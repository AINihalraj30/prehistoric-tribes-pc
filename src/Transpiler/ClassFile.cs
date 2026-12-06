// Minimal Java class-file reader used by the JAR -> C# transpiler.
// Original code for the Prehistoric Tribes PC project (MIT).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PtPort.Transpiler {

public sealed class CpEntry {
    public int Tag;
    public int A, B;          // indices (class/nameAndType/etc.)
    public int IntValue;
    public long LongValue;
    public string Utf8;
}

public sealed class ExceptionEntry {
    public int StartPc, EndPc, HandlerPc, CatchType;
}

public sealed class MethodInfo {
    public int Access;
    public string Name;
    public string Desc;
    public int MaxStack, MaxLocals;
    public byte[] Code;
    public List<ExceptionEntry> Exceptions = new List<ExceptionEntry>();
    public bool IsStatic { get { return (Access & 0x0008) != 0; } }
    public bool IsAbstract { get { return (Access & 0x0400) != 0; } }
}

public sealed class FieldInfo {
    public int Access;
    public string Name;
    public string Desc;
    public bool IsStatic { get { return (Access & 0x0008) != 0; } }
}

public sealed class ClassFile {
    public CpEntry[] Cp;
    public int Access;
    public string Name;
    public string SuperName;
    public List<string> Interfaces = new List<string>();
    public List<FieldInfo> Fields = new List<FieldInfo>();
    public List<MethodInfo> Methods = new List<MethodInfo>();

    public string Utf(int idx) { return Cp[idx].Utf8; }
    public string ClassName(int idx) { return Utf(Cp[idx].A); }

    // Returns owner, name, descriptor for Fieldref/Methodref/InterfaceMethodref.
    public void MemberRef(int idx, out string owner, out string name, out string desc) {
        CpEntry e = Cp[idx];
        owner = ClassName(e.A);
        CpEntry nt = Cp[e.B];
        name = Utf(nt.A);
        desc = Utf(nt.B);
    }

    public static ClassFile Parse(byte[] data) {
        var r = new BeReader(data);
        if (r.U4() != 0xCAFEBABE) throw new InvalidDataException("Not a class file");
        r.U2(); r.U2();
        int cpCount = r.U2();
        var cf = new ClassFile();
        cf.Cp = new CpEntry[cpCount];
        for (int i = 1; i < cpCount; i++) {
            var e = new CpEntry();
            e.Tag = r.U1();
            switch (e.Tag) {
                case 1: { int len = r.U2(); e.Utf8 = DecodeModifiedUtf8(r.Bytes(len)); break; }
                case 3: e.IntValue = (int)r.U4(); break;
                case 4: e.IntValue = (int)r.U4(); break; // float bits
                case 5: case 6: { long hi = r.U4(); long lo = r.U4(); e.LongValue = (hi << 32) | (lo & 0xFFFFFFFFL); break; }
                case 7: case 8: e.A = r.U2(); break;
                case 9: case 10: case 11: case 12: e.A = r.U2(); e.B = r.U2(); break;
                default: throw new InvalidDataException("Unknown constant pool tag " + e.Tag);
            }
            cf.Cp[i] = e;
            if (e.Tag == 5 || e.Tag == 6) i++;
        }
        cf.Access = r.U2();
        cf.Name = cf.ClassName(r.U2());
        int sup = r.U2();
        cf.SuperName = sup == 0 ? null : cf.ClassName(sup);
        int ifCount = r.U2();
        for (int i = 0; i < ifCount; i++) cf.Interfaces.Add(cf.ClassName(r.U2()));
        int fCount = r.U2();
        for (int i = 0; i < fCount; i++) {
            var f = new FieldInfo();
            f.Access = r.U2(); f.Name = cf.Utf(r.U2()); f.Desc = cf.Utf(r.U2());
            int ac = r.U2();
            for (int j = 0; j < ac; j++) { r.U2(); int len = (int)r.U4(); r.Skip(len); }
            cf.Fields.Add(f);
        }
        int mCount = r.U2();
        for (int i = 0; i < mCount; i++) {
            var m = new MethodInfo();
            m.Access = r.U2(); m.Name = cf.Utf(r.U2()); m.Desc = cf.Utf(r.U2());
            int ac = r.U2();
            for (int j = 0; j < ac; j++) {
                string an = cf.Utf(r.U2());
                int len = (int)r.U4();
                if (an == "Code") {
                    int end = r.Pos + len;
                    m.MaxStack = r.U2(); m.MaxLocals = r.U2();
                    int codeLen = (int)r.U4();
                    m.Code = r.Bytes(codeLen);
                    int exCount = r.U2();
                    for (int k = 0; k < exCount; k++) {
                        var ex = new ExceptionEntry();
                        ex.StartPc = r.U2(); ex.EndPc = r.U2(); ex.HandlerPc = r.U2(); ex.CatchType = r.U2();
                        m.Exceptions.Add(ex);
                    }
                    r.Pos = end;
                } else r.Skip(len);
            }
            cf.Methods.Add(m);
        }
        return cf;
    }

    static string DecodeModifiedUtf8(byte[] b) {
        var sb = new StringBuilder();
        int i = 0;
        while (i < b.Length) {
            int c = b[i] & 0xFF;
            if (c < 0x80) { sb.Append((char)c); i++; }
            else if ((c & 0xE0) == 0xC0) { sb.Append((char)(((c & 0x1F) << 6) | (b[i + 1] & 0x3F))); i += 2; }
            else { sb.Append((char)(((c & 0x0F) << 12) | ((b[i + 1] & 0x3F) << 6) | (b[i + 2] & 0x3F))); i += 3; }
        }
        return sb.ToString();
    }
}

internal sealed class BeReader {
    readonly byte[] _d; public int Pos;
    public BeReader(byte[] d) { _d = d; }
    public int U1() { return _d[Pos++]; }
    public int U2() { int v = (_d[Pos] << 8) | _d[Pos + 1]; Pos += 2; return v; }
    public uint U4() { uint v = ((uint)_d[Pos] << 24) | ((uint)_d[Pos + 1] << 16) | ((uint)_d[Pos + 2] << 8) | _d[Pos + 3]; Pos += 4; return v; }
    public byte[] Bytes(int n) { var b = new byte[n]; Buffer.BlockCopy(_d, Pos, b, 0, n); Pos += n; return b; }
    public void Skip(int n) { Pos += n; }
}
}
