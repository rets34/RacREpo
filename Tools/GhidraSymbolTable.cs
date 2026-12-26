using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// Loads function symbols from a Ghidra export so decompiled functions can be
// seeded and named like an OpenGOAL-style port (real names instead of func_XXXXXXXX).
//
// Primary format: Data/ghidra_symbols.tsv   ->  addr<TAB>name[TAB]namespace[TAB]source
// Fallback format: raw Ghidra CSV export whose header row contains "Name" and "Location"
//                  (optionally "Type", "Source").

public sealed class GhidraSymbolTable
{
    private readonly Dictionary<uint, string> _nameByAddress;

    /// <summary>All known function start addresses, sorted ascending.</summary>
    public IReadOnlyList<uint> FunctionAddresses { get; }

    /// <summary>Total number of function addresses in the table.</summary>
    public int AddressCount => _nameByAddress.Count;

    /// <summary>Number of addresses that have a usable (non-auto) symbol name.</summary>
    public int NamedCount { get; }

    private GhidraSymbolTable(Dictionary<uint, string> names)
    {
        _nameByAddress = names;
        List<uint> list = new(names.Keys);
        list.Sort();
        FunctionAddresses = list;
        int named = 0;
        foreach (var v in names.Values) if (v.Length > 0) named++;
        NamedCount = named;
    }

    /// <summary>Returns the C-safe symbol name for <paramref name="address"/>, or "" when none.</summary>
    public string GetName(uint address)
    {
        return _nameByAddress.TryGetValue(address, out var n) ? n : "";
    }

    // Search upward from the app base directory (up to 8 levels), then CWD.
    public static GhidraSymbolTable? Load()
    {
        List<string> dirs = new();
        string? cur = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(cur); i++)
        {
            if (!dirs.Contains(cur)) dirs.Add(cur!);
            var parentDir = Directory.GetParent(cur);
            cur = parentDir?.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        try
        {
            string cwd = Directory.GetCurrentDirectory();
            if (!dirs.Contains(cwd)) dirs.Add(cwd);
        }
        catch { /* CWD unavailable */ }

        foreach (var dir in dirs)
        {
            string[] candidates = new[]
            {
                Path.Combine(dir, "Data", "ghidra_symbols.tsv"),
                Path.Combine(dir, "ghidra_symbols.tsv"),
                Path.Combine(dir, "Data", "ghidra_symbols.csv"),
                Path.Combine(dir, "ghidra_symbols.csv"),
            };
            foreach (var file in candidates)
            {
                if (!File.Exists(file)) continue;
                try
                {
                    var table = ParseFile(file);
                    if (table != null && table.AddressCount > 0) return table;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[GHIDRA] Failed to parse " + file + ": " + ex.Message);
                }
            }
        }
        return null;
    }

    private static GhidraSymbolTable? ParseFile(string path)
    {
        List<(uint Addr, string Name, int Prio)> rows = new();
        if (Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            ParseGhidraCsv(path, rows);
        else
            ParseTsv(path, rows);
        return Build(rows);
    }

    private static void ParseTsv(string path, List<(uint Addr, string Name, int Prio)> rows)
    {
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0 || line.StartsWith("#")) continue;
            string[] cols = line.Split('\t');
            if (cols.Length < 2) continue;
            if (!TryParseHex(cols[0], out uint addr)) continue;
            int prio = SourcePriority(cols.Length >= 4 ? cols[3] : "Default");
            rows.Add((addr, cols[1].Trim(), prio));
        }
    }

    private static void ParseGhidraCsv(string path, List<(uint Addr, string Name, int Prio)> rows)
    {
        bool headerSeen = false;
        int nameCol = -1, locCol = -1, typeCol = -1, srcCol = -1;

        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            List<string> cols = SplitCsvLine(line);
            if (!headerSeen)
            {
                headerSeen = true;
                for (int i = 0; i < cols.Count; i++)
                {
                    string h = cols[i].Trim().ToLowerInvariant();
                    if (h == "name") nameCol = i;
                    else if (h == "location") locCol = i;
                    else if (h == "type") typeCol = i;
                    else if (h == "source") srcCol = i;
                }
                continue;
            }
            if (nameCol < 0 || locCol < 0) return; // not a symbol CSV; give up on this file
            string type = (typeCol >= 0 && typeCol < cols.Count) ? cols[typeCol] : "";
            if (type != "Function" && type != "Thunk Function") continue;
            string name = nameCol < cols.Count ? cols[nameCol].Trim() : "";
            string loc = locCol < cols.Count ? cols[locCol].Trim() : "";
            if (!TryParseHex(loc, out uint addr)) continue;
            int prio = (srcCol >= 0 && srcCol < cols.Count) ? SourcePriority(cols[srcCol]) : 1;
            rows.Add((addr, name, prio));
        }
    }

    private static GhidraSymbolTable? Build(List<(uint Addr, string Name, int Prio)> rows)
    {
        // Dedup by address: higher source priority wins (User Defined > Analysis > Imported > other);
        // on a tie the first row in file order wins; at equal priority an empty name loses to non-empty.
        var best = new Dictionary<uint, (string Name, int Prio)>();
        foreach (var r in rows)
        {
            if (!best.TryGetValue(r.Addr, out var cur))
            {
                best[r.Addr] = (r.Name, r.Prio);
                continue;
            }
            bool replace = r.Prio > cur.Prio ||
                           (r.Prio == cur.Prio && !string.IsNullOrWhiteSpace(r.Name) && string.IsNullOrWhiteSpace(cur.Name));
            if (replace) best[r.Addr] = (r.Name, r.Prio);
        }

        var reserved = BuildReservedNames();
        var used = new HashSet<string>(reserved);
        var names = new Dictionary<uint, string>();

        List<uint> sorted = new(best.Keys);
        sorted.Sort();
        foreach (var addr in sorted)
        {
            string? cname = MakeCName(best[addr].Name);
            if (cname == null)
            {
                names[addr] = "";
                continue;
            }
            if (reserved.Contains(cname)) cname = "fn_" + cname;

            string baseName = cname;
            int k = 2;
            while (!used.Add(cname)) cname = baseName + "_" + k++;
            names[addr] = cname;
        }

        GhidraSymbolTable table = new(names);
        return table.AddressCount > 0 ? table : null;
    }

    private static readonly Regex AutoNameRegex = new("^(FUN|SUB)_[0-9A-Fa-f]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Returns a valid C identifier, or null when the symbol is empty / a Ghidra auto-name.
    private static string? MakeCName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (AutoNameRegex.IsMatch(raw)) return null;

        char[] buf = new char[raw.Length];
        int len = 0;
        foreach (char c in raw)
            buf[len++] = (c == '_' || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) ? c : '_';
        string name = new string(buf, 0, len);
        if (name.Length == 0) return null;
        if (char.IsDigit(name[0])) name = "f_" + name;
        return name;
    }

    private static int SourcePriority(string source)
    {
        switch ((source ?? "").Trim())
        {
            case "User Defined": return 4;
            case "Analysis": return 3;
            case "Imported": return 2;
            default: return 1;
        }
    }

    private static bool TryParseHex(string s, out uint addr)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        if (s.Length == 0 || s.Length > 8) { addr = 0; return false; }
        uint v = 0;
        foreach (char c in s)
        {
            int d;
            if (c >= '0' && c <= '9') d = c - '0';
            else if (c >= 'a' && c <= 'f') d = c - 'a' + 10;
            else if (c >= 'A' && c <= 'F') d = c - 'A' + 10;
            else { addr = 0; return false; }
            v = (v << 4) | (uint)d;
        }
        if (v == 0) { addr = 0; return false; }
        addr = v;
        return true;
    }

    // Minimal single-line RFC 4180 record parser.
    private static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else
            {
                if (c == '"') inQuotes = true;
                else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
        }
        fields.Add(sb.ToString());
        return fields;
    }

    private static HashSet<string> BuildReservedNames()
    {
        string[] list = new[]
        {
            // C99 keywords / special identifiers.
            "auto","break","case","char","const","continue","default","double","do","else",
            "enum","extern","float","for","goto","if","inline","int","long","register",
            "restrict","return","short","signed","sizeof","static","struct","switch","typedef",
            "union","unsigned","void","volatile","while",
            "_Alignas","_Alignof","_Atomic","_Bool","_Complex","_Generic","_Imaginary",
            "_Noreturn","_Static_assert","_Thread_local",
            // Symbols emitted by the generated runtime / launcher.
            "main","mem","gpr","InitRegisters","LoadMemoryImage","UnresolvedBranch","CallIndirect",
            // Typedefs and macros used in generated code.
            "u8","s8","u16","s16","u32","s32","u64","s64","f32","f64","bool","NULL",
            "size_t","ptrdiff_t","intptr_t","uintptr_t",
            // Common libc names (avoid shadowing).
            "printf","fprintf","sprintf","snprintf","vsnprintf","vprintf","exit","abort","atexit",
            "malloc","calloc","free","realloc","memcpy","memmove","memset","memcmp","strlen",
            "strcpy","strncpy","strcat","strcmp","strncmp","strstr","atoi","atol","atof","abs",
            "labs","fabs","floor","ceil","sqrt","pow","sin","cos","tan","asin","acos","atan",
            "atan2","log","log10","exp","rand","srand","min","max","error","assert","time","clock",
            "getenv","system","sleep","usleep","putc","puts","getchar","putchar","fopen","fclose",
            "fread","fwrite","fseek","ftell","fflush","getc","getline","strtok","strspn","strcspn",
            "tolower","toupper"
        };
        return new HashSet<string>(list);
    }
}
