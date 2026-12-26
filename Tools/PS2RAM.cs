using System;

public class PS2RAM
{
    public const int RAM_SIZE = 32 * 1024 * 1024;

    private readonly byte[] _ram = new byte[RAM_SIZE];

    public void Write(uint address, byte[] data)
    {
        uint baseAddress = address & 0x01FFFFFF;
        Array.Copy(data, 0, _ram, (int)baseAddress, data.Length);
    }

    public byte Read8(uint address)
    {
        return _ram[address & 0x01FFFFFF];
    }

    // PS2 EE is little-endian (ELF e_ident[5]==0x01); halfwords and words are
    // assembled least-significant byte first. Fixed in Round 19 — the previous
    // big-endian assembly misdecoded every instruction fetched through this path.
    public ushort Read16(uint address)
    {
        uint a = address & 0x01FFFFFF;
        return (ushort)((_ram[a + 1] << 8) | _ram[a]);
    }

    public uint Read32(uint address)
    {
        uint a = address & 0x01FFFFFF;
        return (uint)(_ram[a] |
                      (_ram[a + 1] << 8) |
                      (_ram[a + 2] << 16) |
                      ((uint)_ram[a + 3] << 24));
    }

    public byte[] GetRawBytes()
    {
        return (byte[])_ram.Clone();
    }
}
