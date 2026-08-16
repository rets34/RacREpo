using System;

public static class PS2SyscallEmitter
{
    public static string Emit(MIPSInstruction instr)
    {
        if (!instr.IsSyscall)
            return $"// not syscall: {instr}";

        int id = instr.SyscallCode;

        string name = PS2SyscallABIResolver.GetName(id);

        // Basic syscall emission layer for generated C runtime
        return id switch
        {
            0x00 => "/* syscall 0 */",
            0x3C => "FlushCache();",
            0x3D => "EnableInterrupts();",
            0x3E => "DisableInterrupts();",

            0x01 => "ExitProgram(); return;",
            0x02 => "PrintSyscall(v0);",
            0x03 => "UnknownSyscall(0x03);",
            0x10 => "IO(a0, a1, a2, a3);",
            0x15 => "IO(a0, a1, a2, a3);",

            _ => $"UnknownSyscall({id});"
        };
    }
}