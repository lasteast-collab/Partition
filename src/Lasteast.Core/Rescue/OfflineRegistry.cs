using System.Buffers.Binary;
using System.Text;

namespace Lasteast.Core.Rescue;

/// <summary>Read access to registry keys, either a hive file of an installed (offline) Windows or the running system.</summary>
public interface IRegistrySource
{
    string? GetString(string keyPath, string valueName);
    uint? GetDword(string keyPath, string valueName);
    IReadOnlyList<string> SubKeys(string keyPath);
}

/// <summary>
/// A read-only parser for registry hive files (regf), used to identify Windows installations that are not running
/// (from the rescue environment, or a second Windows on another disk). It reads key names and plain values only:
/// it never opens the SAM or SECURITY hives and has no code to read credentials.
/// </summary>
public sealed class OfflineHive : IRegistrySource
{
    private const int HbinStart = 0x1000;
    private readonly byte[] _data;
    private readonly int _root;

    public OfflineHive(byte[] data)
    {
        _data = data;
        if (data.Length < HbinStart + 32 || Encoding.ASCII.GetString(data, 0, 4) != "regf") throw new FormatException("not a registry hive");
        _root = I32(0x24);
        if (Sig(_root) != "nk") throw new FormatException("hive root key not found");
    }

    private int I32(int fileOffset) => BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(fileOffset));
    private ushort U16(int fileOffset) => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(fileOffset));

    /// <summary>File offset of a cell's data (after its size field).</summary>
    private int Cell(int cellOffset)
    {
        var at = HbinStart + cellOffset + 4;
        if (cellOffset < 0 || at + 2 > _data.Length) throw new FormatException("cell outside the hive");
        return at;
    }

    private string Sig(int cellOffset) => Encoding.ASCII.GetString(_data, Cell(cellOffset), 2);

    private string KeyName(int nk)
    {
        var p = Cell(nk);
        var len = U16(p + 72);
        var flags = U16(p + 2);
        return (flags & 0x20) != 0 ? Encoding.Latin1.GetString(_data, p + 76, len) : Encoding.Unicode.GetString(_data, p + 76, len);
    }

    private IEnumerable<int> Children(int nk)
    {
        var p = Cell(nk);
        var count = I32(p + 20);
        if (count <= 0) return Array.Empty<int>();
        var list = new List<int>(count);
        Collect(I32(p + 28), list, 0);
        return list;
    }

    private void Collect(int listCell, List<int> into, int depth)
    {
        if (depth > 4 || listCell <= 0) return;
        var p = Cell(listCell);
        var sig = Encoding.ASCII.GetString(_data, p, 2);
        int n = U16(p + 2);
        switch (sig)
        {
            case "lf" or "lh":
                for (var i = 0; i < n; i++) into.Add(I32(p + 4 + i * 8));
                break;
            case "li":
                for (var i = 0; i < n; i++) into.Add(I32(p + 4 + i * 4));
                break;
            case "ri":
                for (var i = 0; i < n; i++) Collect(I32(p + 4 + i * 4), into, depth + 1);
                break;
        }
    }

    private int? Find(string path)
    {
        var cur = _root;
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            int? next = null;
            foreach (var c in Children(cur))
                if (Sig(c) == "nk" && string.Equals(KeyName(c), part, StringComparison.OrdinalIgnoreCase)) { next = c; break; }
            if (next is null) return null;
            cur = next.Value;
        }
        return cur;
    }

    private (uint Type, byte[] Data)? Value(string keyPath, string name)
    {
        var nk = Find(keyPath);
        if (nk is null) return null;
        var p = Cell(nk.Value);
        var count = I32(p + 36);
        if (count <= 0) return null;
        var list = Cell(I32(p + 40));
        for (var i = 0; i < count; i++)
        {
            var vk = I32(list + i * 4);
            var v = Cell(vk);
            if (Encoding.ASCII.GetString(_data, v, 2) != "vk") continue;
            int nameLen = U16(v + 2);
            var flags = U16(v + 16);
            var vname = nameLen == 0 ? "" : (flags & 1) != 0 ? Encoding.Latin1.GetString(_data, v + 20, nameLen) : Encoding.Unicode.GetString(_data, v + 20, nameLen);
            if (!string.Equals(vname, name, StringComparison.OrdinalIgnoreCase)) continue;
            var size = (uint)I32(v + 4);
            var type = (uint)I32(v + 12);
            if ((size & 0x80000000) != 0) // stored in the offset field itself
                return (type, _data.AsSpan(v + 8, (int)Math.Min(4, size & 0x7FFFFFFF)).ToArray());
            if (size > 1 << 20) return null;
            var d = Cell(I32(v + 8));
            if (d + size > _data.Length || Encoding.ASCII.GetString(_data, d, 2) == "db") return null; // big data blocks are not needed here
            return (type, _data.AsSpan(d, (int)size).ToArray());
        }
        return null;
    }

    public string? GetString(string keyPath, string valueName)
    {
        var v = Value(keyPath, valueName);
        if (v is not { } x || x.Type is not (1 or 2)) return null; // REG_SZ, REG_EXPAND_SZ
        return Encoding.Unicode.GetString(x.Data).TrimEnd('\0');
    }

    public uint? GetDword(string keyPath, string valueName)
    {
        var v = Value(keyPath, valueName);
        return v is { Type: 4, Data.Length: >= 4 } x ? BinaryPrimitives.ReadUInt32LittleEndian(x.Data) : null;
    }

    public IReadOnlyList<string> SubKeys(string keyPath)
    {
        var nk = Find(keyPath);
        return nk is null ? Array.Empty<string>() : Children(nk.Value).Where(c => Sig(c) == "nk").Select(KeyName).ToList();
    }
}

/// <summary>Builds small hive files (tests and fixtures): keys with string and DWORD values.</summary>
public sealed class HiveBuilder
{
    private sealed class Node
    {
        public string Name = "";
        public readonly List<Node> Children = new();
        public readonly List<(string Name, uint Type, byte[] Data)> Values = new();
    }

    private const int HbinStart = 0x1000;
    private readonly Node _root = new() { Name = "ROOT" };

    private Node Path(string path)
    {
        var k = _root;
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var c = k.Children.FirstOrDefault(x => string.Equals(x.Name, part, StringComparison.OrdinalIgnoreCase));
            if (c is null) k.Children.Add(c = new Node { Name = part });
            k = c;
        }
        return k;
    }

    public HiveBuilder Key(string path) { Path(path); return this; }
    public HiveBuilder String(string path, string name, string value) { Path(path).Values.Add((name, 1, Encoding.Unicode.GetBytes(value + "\0"))); return this; }
    public HiveBuilder Dword(string path, string name, uint value) { Path(path).Values.Add((name, 4, BitConverter.GetBytes(value))); return this; }

    public byte[] Build()
    {
        var bin = new List<byte>(new byte[32]); // cell offsets count from the hbin start, whose 32-byte header comes first
        int Alloc(byte[] body)
        {
            var off = bin.Count;
            var total = (body.Length + 4 + 7) & ~7;
            bin.AddRange(BitConverter.GetBytes(-total));
            bin.AddRange(body);
            bin.AddRange(new byte[total - 4 - body.Length]);
            return off;
        }

        int Write(Node k, int parent)
        {
            var name = Encoding.Latin1.GetBytes(k.Name);
            var nk = new byte[76 + name.Length];
            var at = Alloc(nk); // reserve, patched below
            var body = at + 4;
            void Put(int o, int v) { var b = BitConverter.GetBytes(v); for (var i = 0; i < 4; i++) bin[body + o + i] = b[i]; }
            void Put16(int o, int v) { bin[body + o] = (byte)v; bin[body + o + 1] = (byte)(v >> 8); }
            bin[body] = (byte)'n'; bin[body + 1] = (byte)'k';
            Put16(2, 0x20 | (parent < 0 ? 0x04 : 0));
            Put(16, parent);
            Put16(72, name.Length);
            for (var i = 0; i < name.Length; i++) bin[body + 76 + i] = name[i];
            var children = k.Children.Select(c => Write(c, at)).ToList();
            if (children.Count > 0)
            {
                var lf = new byte[4 + children.Count * 8];
                lf[0] = (byte)'l'; lf[1] = (byte)'f';
                BitConverter.GetBytes((ushort)children.Count).CopyTo(lf, 2);
                for (var i = 0; i < children.Count; i++) BitConverter.GetBytes(children[i]).CopyTo(lf, 4 + i * 8);
                Put(20, children.Count);
                Put(28, Alloc(lf));
            }
            else Put(28, -1);
            if (k.Values.Count > 0)
            {
                var vks = new List<int>();
                foreach (var (vn, type, data) in k.Values)
                {
                    var dataCell = data.Length <= 4 ? -1 : Alloc(data);
                    var nb = Encoding.Latin1.GetBytes(vn);
                    var vk = new byte[20 + nb.Length];
                    vk[0] = (byte)'v'; vk[1] = (byte)'k';
                    BitConverter.GetBytes((ushort)nb.Length).CopyTo(vk, 2);
                    BitConverter.GetBytes(data.Length <= 4 ? (uint)data.Length | 0x80000000 : (uint)data.Length).CopyTo(vk, 4);
                    if (data.Length <= 4) data.CopyTo(vk, 8); else BitConverter.GetBytes(dataCell).CopyTo(vk, 8);
                    BitConverter.GetBytes(type).CopyTo(vk, 12);
                    BitConverter.GetBytes((ushort)1).CopyTo(vk, 16);
                    nb.CopyTo(vk, 20);
                    vks.Add(Alloc(vk));
                }
                Put(36, vks.Count);
                Put(40, Alloc(vks.SelectMany(BitConverter.GetBytes).ToArray()));
            }
            else Put(40, -1);
            return at;
        }

        var root = Write(_root, -1);
        var binSize = (bin.Count + 0xFFF) & ~0xFFF;
        var file = new byte[HbinStart + binSize];
        Encoding.ASCII.GetBytes("regf").CopyTo(file, 0);
        BitConverter.GetBytes(root).CopyTo(file, 0x24);
        BitConverter.GetBytes(binSize).CopyTo(file, 0x28);
        bin.ToArray().CopyTo(file, HbinStart);
        Encoding.ASCII.GetBytes("hbin").CopyTo(file, HbinStart);
        BitConverter.GetBytes(binSize).CopyTo(file, HbinStart + 8);
        return file;
    }
}
