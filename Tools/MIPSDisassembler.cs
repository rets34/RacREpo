using System;

// Round 19 (Option A): full opcode-map correction per real MIPS I / EE ISA.
// Previous versions had every I-type immediate opcode shifted two slots
// (e.g. addi@0x06 instead of blez@0x06), mislabeled most SPECIAL functs,
// and classified op==0x0F as SYSCALL — which is really LUI. The bogus
// syscall classification was the source of all pre-Round-19 "syscall"
// events; true SYSCALL lives in SPECIAL with funct==0x0C.
public static class MIPSDisassembler
{
    public static MIPSInstruction Decode(uint address, uint instruction)
    {
        uint opcode = instruction >> 26;

        var result = new MIPSInstruction
        {
            Address = address,
            Raw = instruction,
            Mnemonic = "unknown",
            Operands = $"0x{instruction:X8}",
            Opcode = opcode
        };

        switch (opcode)
        {
            case 0x00:
                DecodeSpecial(instruction, result);
                break;

            case 0x01:
                DecodeRegImm(address, instruction, result);
                break;

            case 0x02:
                DecodeJType(address, instruction, "j", result);
                break;

            case 0x03:
                DecodeJType(address, instruction, "jal", result);
                break;

            // NOTE (Round 19): opcode 0x0F is LUI under the real ISA — it is NOT a
            // syscall. The old special-case here turned every lui into a false
            // syscall event. 0x0F now flows into DecodeIType below. True SYSCALL is
            // SPECIAL funct 0x0C, detected in DecodeSpecial().

            case 0x04:
            case 0x05:
            case 0x06:
            case 0x07:
            case 0x08:
            case 0x09:
            case 0x0A:
            case 0x0B:
            case 0x0C:
            case 0x0D:
            case 0x0E:
            case 0x0F:
            case 0x1E:
            case 0x1F:
            case 0x20:
            case 0x21:
            case 0x23:
            case 0x24:
            case 0x25:
            case 0x28:
            case 0x29:
            case 0x2B:
            case 0x32:
            case 0x3A:
                DecodeIType(address, instruction, opcode, result);
                break;

            case 0x45: // bc1f (COP1 float branch)
            case 0x46: // bc1t
            case 0x4D: // bc2f (COP2 vector branch)
            case 0x4E: // bc2t
                result.IsBranch = true;
                result.Mnemonic = opcode == 0x45 ? "bc1f" : opcode == 0x46 ? "bc1t"
                    : opcode == 0x4D ? "bc2f" : "bc2t";
                int copImm = (short)(instruction & 0xFFFF);
                // Branch offset base is PBC = branch address + 8 (instruction after
                // the delay slot). Empirically confirmed Round 19: pc+8-based targets
                // land on function prologues 66x vs 10x for pc+4.
                uint copTarget = (uint)(address + 8) + ((uint)copImm << 2);
                result.BranchTarget = copTarget;
                result.Operands = $"{Reg((instruction >> 16) & 0x1F)} != 0, 0x{copTarget:X8}";
                break;

            default:
                result.Operands = $"0x{instruction:X8}";
                break;
        }

        return result;
    }

    private static void DecodeSpecial(uint instruction, MIPSInstruction result)
    {
        result.Type = MIPSInstructionType.RType;

        result.Rs = (instruction >> 21) & 0x1F;
        result.Rt = (instruction >> 16) & 0x1F;
        result.Rd = (instruction >> 11) & 0x1F;
        result.Shamt = (instruction >> 6) & 0x1F;
        result.Funct = instruction & 0x3F;

        // Round 19: funct positions corrected to the real MIPS I table.
        //   sll=0x00  srl=0x02  sra=0x03  sllv=0x04  srlv=0x06  srav=0x07
        //   jr=0x08  jalr=0x09  syscall=0x0C  break=0x0D  sync=0x0F
        //   mfhi=0x10 mthi=0x11 mflo=0x12 mtlo=0x13
        //   mult=0x18 multu=0x19 div=0x1A divu=0x1B
        switch (result.Funct)
        {
            case 0x00: // sll
                result.Mnemonic = "sll";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {result.Shamt}";
                break;

            case 0x01: // rott (rotate right logical — rare)
                result.Mnemonic = "rott";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {result.Shamt}";
                break;

            case 0x02: // srl
                result.Mnemonic = "srl";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {result.Shamt}";
                break;

            case 0x03: // sra
                result.Mnemonic = "sra";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {result.Shamt}";
                break;

            case 0x04: // sllv (variable shift amount in Rs)
                result.Mnemonic = "sllv";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {Reg(result.Rs)}";
                break;

            case 0x06: // srlv
                result.Mnemonic = "srlv";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {Reg(result.Rs)}";
                break;

            case 0x07: // srav
                result.Mnemonic = "srav";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rt)}, {Reg(result.Rs)}";
                break;

            case 0x08:
                // Only `jr $ra` terminates a function (return to caller).
                // PLT-style tail calls use `jr $t9` etc.; flagging those as
                // returns truncates real functions during seed probing.
                result.IsReturn = (result.Rs == 31);
                result.Mnemonic = "jr";
                result.Operands = Reg(result.Rs);
                break;

            case 0x09:
                result.IsJump = true;
                result.Mnemonic = "jalr";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}";
                break;

            case 0x0A: // movz (MIPS II — rare on EE, cheap insurance)
                result.Mnemonic = "movz";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x0B: // movn
                result.Mnemonic = "movn";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x0C: // SYSCALL — the only true syscall encoding on MIPS I/EE.
                        // The service number lives in $v0 at runtime (not statically
                        // visible here); SyscallCode = -1 marks "dynamic, see $v0".
                result.IsSyscall = true;
                result.SyscallCode = -1;
                result.Mnemonic = "syscall";
                result.Operands = "svc=$v0";
                break;

            case 0x0D: // BREAK (debug trap)
                result.Mnemonic = "break";
                result.Operands = $"{result.Shamt}";
                break;

            case 0x0F: // SYNC — memory barrier, no GPR effect
                result.Mnemonic = "sync";
                result.Operands = string.Empty;
                break;

            case 0x10: // mfhi (HI state not modeled yet — translator emits a no-op)
                result.Mnemonic = "mfhi";
                result.Operands = Reg(result.Rd);
                break;

            case 0x11: // mthi
                result.Mnemonic = "mthi";
                result.Operands = Reg(result.Rs);
                break;

            case 0x12: // mflo (LO state not modeled yet — translator emits a no-op)
                result.Mnemonic = "mflo";
                result.Operands = Reg(result.Rd);
                break;

            case 0x13: // mtlo
                result.Mnemonic = "mtlo";
                result.Operands = Reg(result.Rs);
                break;

            case 0x18: // mult (signed) — PS2 code is full of mult/multu
                result.Mnemonic = "mult";
                result.Operands = $"{Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x19: // multu
                result.Mnemonic = "multu";
                result.Operands = $"{Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x1A: // div (signed)
                result.Mnemonic = "div";
                result.Operands = $"{Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x1B: // divu
                result.Mnemonic = "divu";
                result.Operands = $"{Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x20:
                result.Mnemonic = "add";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x21:
                result.Mnemonic = "addu";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x22:
                result.Mnemonic = "sub";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x23:
                result.Mnemonic = "subu";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x24:
                result.Mnemonic = "and";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x25:
                result.Mnemonic = "or";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x26:
                result.Mnemonic = "xor";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x27:
                result.Mnemonic = "nor";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x2A:
                result.Mnemonic = "slt";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            case 0x2B:
                result.Mnemonic = "sltu";
                result.Operands = $"{Reg(result.Rd)}, {Reg(result.Rs)}, {Reg(result.Rt)}";
                break;

            default:
                result.Mnemonic = "unknown";
                result.Operands = $"0x{instruction:X8}";
                break;
        }
    }

    private static void DecodeJType(uint address, uint instruction, string mnemonic, MIPSInstruction result)
    {
        uint target = instruction & 0x03FFFFFF;

        result.Type = MIPSInstructionType.JType;
        result.IsJump = true;

        result.Target = target;
        result.TargetAddress = (address & 0xF0000000) | (target << 2);

        result.Mnemonic = mnemonic;
        result.Operands = $"0x{result.TargetAddress:X8}";
    }

    private static void DecodeRegImm(
        uint address,
        uint instruction,
        MIPSInstruction result)
    {
        result.Type = MIPSInstructionType.IType;

        result.Rs = (instruction >> 21) & 0x1F;
        uint rt = (instruction >> 16) & 0x1F;

        result.Immediate = (short)(instruction & 0xFFFF);

        // PBC-based target: branch address + 8 (see Round 19 note in Decode()).
        uint target = (uint)(address + 8) + ((uint)(short)result.Immediate << 2);

        switch (rt)
        {
            case 0x00: // bltz
                result.IsBranch = true;
                result.BranchTarget = target;
                result.Mnemonic = "bltz";
                result.Operands = $"{Reg(result.Rs)}, 0x{target:X8}";
                break;

            case 0x01: // bgez
                result.IsBranch = true;
                result.BranchTarget = target;
                result.Mnemonic = "bgez";
                result.Operands = $"{Reg(result.Rs)}, 0x{target:X8}";
                break;

            case 0x10: // bltzal — branch and link (rare on EE)
                result.IsBranch = true;
                result.BranchTarget = target;
                result.Mnemonic = "bltzal";
                result.Operands = $"{Reg(result.Rs)}, 0x{target:X8}";
                break;

            case 0x11: // bgezal — branch and link (rare on EE)
                result.IsBranch = true;
                result.BranchTarget = target;
                result.Mnemonic = "bgezal";
                result.Operands = $"{Reg(result.Rs)}, 0x{target:X8}";
                break;

            default: // bltzl(0x12)/bgezll(0x13), tge/tlt/trap-family, DI/EEI... — leave unknown
                result.Mnemonic = "regimm";
                result.Operands = $"0x{instruction:X8}";
                break;
        }
    }

    private static void DecodeIType(
        uint address,
        uint instruction,
        uint opcode,
        MIPSInstruction result)
    {
        result.Type = MIPSInstructionType.IType;

        result.Rs = (instruction >> 21) & 0x1F;
        result.Rt = (instruction >> 16) & 0x1F;

        result.Immediate = (short)(instruction & 0xFFFF);
        result.UImmediate = (ushort)(instruction & 0xFFFF);

        // Round 19: real MIPS I immediate-opcode map.
        //   0x04 beq | 0x05 bne | 0x06 blez | 0x07 bgtz
        //   0x08 addi | 0x09 addiu | 0x0A slti | 0x0B sltiu
        //   0x0C andi | 0x0D ori | 0x0E xori | 0x0F lui
        switch (opcode)
        {
            case 0x04: // beq
            {
                result.IsBranch = true;
                result.BranchTarget = BranchPcPlus8(address, result.Immediate);
                result.Mnemonic = "beq";
                result.Operands = $"{Reg(result.Rs)}, {Reg(result.Rt)}, 0x{result.BranchTarget:X8}";
                break;
            }

            case 0x05: // bne
            {
                result.IsBranch = true;
                result.BranchTarget = BranchPcPlus8(address, result.Immediate);
                result.Mnemonic = "bne";
                result.Operands = $"{Reg(result.Rs)}, {Reg(result.Rt)}, 0x{result.BranchTarget:X8}";
                break;
            }

            case 0x06: // blez — branches on rs <= 0 (was misdecoded as addi)
            {
                result.IsBranch = true;
                result.BranchTarget = BranchPcPlus8(address, result.Immediate);
                result.Mnemonic = "blez";
                result.Operands = $"{Reg(result.Rs)}, 0x{result.BranchTarget:X8}";
                break;
            }

            case 0x07: // bgtz — branches on rs > 0 (was misdecoded as addiu)
            {
                result.IsBranch = true;
                result.BranchTarget = BranchPcPlus8(address, result.Immediate);
                result.Mnemonic = "bgtz";
                result.Operands = $"{Reg(result.Rs)}, 0x{result.BranchTarget:X8}";
                break;
            }

            case 0x08: // addi (was misdecoded as slti)
                result.Mnemonic = "addi";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, {result.Immediate}";
                break;

            case 0x09: // addiu — the workhorse immediate op on EE (was misdecoded as sltiu)
                result.Mnemonic = "addiu";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, {result.Immediate}";
                break;

            case 0x0A: // slti (was misdecoded as andi)
                result.Mnemonic = "slti";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, {result.Immediate}";
                break;

            case 0x0B: // sltiu (was misdecoded as ori)
                result.Mnemonic = "sltiu";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, 0x{result.UImmediate:X}";
                break;

            case 0x0C: // andi (was misdecoded as xori)
                result.Mnemonic = "andi";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, 0x{result.UImmediate:X}";
                break;

            case 0x0D: // ori (was misdecoded as lui)
                result.Mnemonic = "ori";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, 0x{result.UImmediate:X}";
                break;

            case 0x0E: // xori (was misdecoded as sync)
                result.Mnemonic = "xori";
                result.Operands = $"{Reg(result.Rt)}, {Reg(result.Rs)}, 0x{result.UImmediate:X}";
                break;

            case 0x0F: // lui — NOT a syscall (was misclassified as one; source of all
                        // pre-Round-19 false syscall events)
                result.Mnemonic = "lui";
                result.Operands = $"{Reg(result.Rt)}, 0x{result.UImmediate:X}";
                break;

            case 0x1E: // lq
                result.IsLoad = true;
                result.Mnemonic = "lq";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x1F: // sq
                result.IsStore = true;
                result.Mnemonic = "sq";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x20: // lb
                result.IsLoad = true;
                result.Mnemonic = "lb";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x21: // lh
                result.IsLoad = true;
                result.Mnemonic = "lh";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x23: // lw
                result.IsLoad = true;
                result.Mnemonic = "lw";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x24: // lbu
                result.IsLoad = true;
                result.Mnemonic = "lbu";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x25: // lhu
                result.IsLoad = true;
                result.Mnemonic = "lhu";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x28: // sb
                result.IsStore = true;
                result.Mnemonic = "sb";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x29: // sh
                result.IsStore = true;
                result.Mnemonic = "sh";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x2B: // sw
                result.IsStore = true;
                result.Mnemonic = "sw";
                result.Operands = $"{Reg(result.Rt)}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x32: // lqc2
                result.IsLoad = true;
                result.Mnemonic = "lqc2";
                result.Operands = $"vf{result.Rt}, {result.Immediate}({Reg(result.Rs)})";
                break;

            case 0x3A: // sqc2
                result.IsStore = true;
                result.Mnemonic = "sqc2";
                result.Operands = $"vf{result.Rt}, {result.Immediate}({Reg(result.Rs)})";
                break;

            default:
                result.Mnemonic = "unknown";
                result.Operands = $"0x{instruction:X8}";
                break;
        }
    }

    // Architectural branch target base: PBC (program counter + 8), i.e. the address
    // of the instruction following the delay slot, plus sign-extended offset * 4.
    private static uint BranchPcPlus8(uint address, short immediate)
    {
        return (uint)(address + 8) + ((uint)immediate << 2);
    }

    private static string Reg(uint r)
    {
        return r switch
        {
            0 => "zero",
            1 => "at",
            2 => "v0",
            3 => "v1",
            4 => "a0",
            5 => "a1",
            6 => "a2",
            7 => "a3",
            8 => "t0",
            9 => "t1",
            10 => "t2",
            11 => "t3",
            12 => "t4",
            13 => "t5",
            14 => "t6",
            15 => "t7",
            16 => "s0",
            17 => "s1",
            18 => "s2",
            19 => "s3",
            20 => "s4",
            21 => "s5",
            22 => "s6",
            23 => "s7",
            24 => "t8",
            25 => "t9",
            28 => "gp",
            29 => "sp",
            30 => "fp",
            31 => "ra",
            _ => $"r{r}"
        };
    }
}