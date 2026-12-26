using System;

public static class PS2SyscallEmitter
{
    // Emits C for a decoded MIPS SYSCALL instruction into the generated runtime.
    //
    // Round-21 rekey: this runtime carries its service number in $v1, not $v0. Ground truth is
    // fully static: every one of the 90 core.text syscall sites is preceded within <=8 instructions
    // by `addiu v1, zero, N`, and 73 of those sites live in a stub-table region (~0x118740+) that
    // repeats `addiu v1,zero,N / syscall / jr ra`. The generated runtime's semantic table is built
    // from exactly this census (see MIPSDecompiler.cs GenerateCRuntime), matched on the exact full
    // 32-bit $v1 value so negative codes like 0xFFFFFF88 are first-class entries.
    //
    // Historical note: the prior emitter filtered on the "rs field of opcode-0x0F words" — a
    // big-endian-era leftover from when misclassified LUI-family words masqueraded as syscalls.
    // After the Round-18 disassembler rewrite every true syscall carries SyscallCode = -1 (dynamic
    // marker), so that filter silently became "emit nothing": zero live UnknownSyscall calls in the
    // Round-20 regen, all 1,564 sites demoted to SUSPECT-DATA comments. This rekey removes the dead
    // path — every decoded SPECIAL/funct-0xC word is a tracked syscall event keyed on $v1.
    public static string Emit(MIPSInstruction instr)
    {
        if (!instr.IsSyscall)
            return $"// not syscall: {instr}";

        uint pc = (uint)instr.Address; // site address, for stderr service tracing

        return $"UnknownSyscall((unsigned)v1, 0x{pc:X8}u);";
    }
}