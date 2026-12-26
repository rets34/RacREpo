using System.Collections.Generic;

public class ElfImage
{
    public uint EntryPoint;

    public List<ElfSegment> Segments { get; set; } = new();

    // Parsed section header table entries (empty when the ELF has no usable SHDRS).
    public List<ElfSection> Sections { get; set; } = new();
}

public class ElfSection
{
    public string Name = "";
    public uint VAddr;
    public uint Offset;
    public uint Size;
}

public class ElfSegment
{
    public uint VAddr;
    public uint FileOffset;
    public uint FileSize;
    public uint MemSize;

    public byte Flags;

    public byte[] Data { get; set; } = Array.Empty<byte>();
}
